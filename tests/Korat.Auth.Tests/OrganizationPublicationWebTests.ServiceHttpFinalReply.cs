using Korat.Cloud.Mcp.Space;
using Korat.Domain.Persistence;
using Korat.GrainInterfaces;

namespace Korat.Auth.Tests;

public sealed partial class OrganizationPublicationWebTests
{
    [Theory]
    [InlineData("reading")]
    [InlineData("released late")]
    [InlineData("expired reply")]
    [InlineData("withdrawn")]
    [InlineData("live")]
    public Task ServiceHttpFinalReplyUsesItsOwnPermissionDuringNotificationDrain(string scenario) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenHttpDispatchSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var drain = NewStopSignal();
            using var stream = new IdleNotificationStream(drain.Task);
            var authority = new HeldOutputAuthority(opening.Authority);
            using var transport = new NotificationsHttpTransport(_ => stream,
                endedOn: scenario == "live" ? null : "tools/list",
                beforePostResponse: async (id, ct) =>
                {
                    if (id == 11 && scenario == "withdrawn") await opening.Withdraw().WaitAsync(ct);
                });
            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                await InitializeHttpStopSessionAsync(probe, session, 10);
                Assert.True(await stream.WaitForReadAsync(ct));
                var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                var elapsed = MemberDispatchProtocol.RenewAfter / 2;
                clock.Advance(elapsed);
                authority.Hold = () => transport.Sent.Contains("tools/list");
                try
                {
                    probe.ListTools(session, 11);
                    if (scenario != "live") await stream.Cancelled.Task.WaitAsync(ct);
                    Assert.False(stopped.IsCompleted);
                    Assert.Equal(31, probe.AvailableNotificationSlots);
                    if (scenario != "withdrawn")
                    {
                        await authority.Held.Task.WaitAsync(ct);
                        // Expire the old GET. The reply has a later, independent deadline.
                        // Keep timers pending to exercise the decision at the return of the read.
                        clock.Advance(scenario == "expired reply" ? MemberDispatchProtocol.Lifetime
                            : MemberDispatchProtocol.Lifetime - elapsed / 2, fireTimers: false);
                        if (scenario == "released late")
                        {
                            drain.TrySetResult();
                            await stopped.WaitAsync(ct);
                        }
                        if (scenario == "live") Assert.False(stream.Cancelled.Task.IsCompleted);
                        authority.Resume.TrySetResult();
                        await authority.Returned.Task.WaitAsync(ct);
                    }

                    if (scenario is "expired reply" or "withdrawn" or "live")
                        await probe.ExpectClosedAsync(opening, session);
                    else
                    {
                        var last = await probe.ReadFrame(session);
                        Assert.Equal(11, last["id"]!.GetValue<int>());
                        Assert.Equal("The MCP server ended this session.", last["error"]!["message"]!.GetValue<string>());
                        await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                    }
                    await stream.Cancelled.Task.WaitAsync(ct);
                    if (scenario != "released late")
                    {
                        Assert.False(stopped.IsCompleted);
                        Assert.Equal(31, probe.AvailableNotificationSlots);
                    }
                }
                finally
                {
                    drain.TrySetResult();
                    authority.Resume.TrySetResult();
                }
                await stopped.WaitAsync(ct);
                Assert.True(stream.Released.Task.IsCompletedSuccessfully);
                Assert.Equal(32, probe.AvailableNotificationSlots);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list"], transport.Sent.ToArray());
                probe.AssertEmpty();
            });
        });

    [Fact]
    public Task ServiceHttpFinalReplyRefusesAnEndedActionOnceAfterTheGetWindowExpires() =>
        WithEmployeeListStatusAsync(async seed =>
        {
            var clock = new IdleNotificationClock(DateTimeOffset.UtcNow);
            await WithInstalledConnectionAsync(seed, async source =>
            {
                await source.AllowAsync();
                var queue = source.Queue;
                var offer = QueuedOffer(await QueuedTicketAsync(source), 399);
                var stopped = Assert.IsAssignableFrom<Task>(queue.NotificationRead);
                source.Transport.EndOnToolCall = true;
                queue.HoldResponse = (id, _) =>
                {
                    Assert.Equal(399, id);
                    // The POST has already reached the upstream. Race its 404 against
                    // a due renewal which hasn't run yet. No success may be released.
                    clock.Advance(MemberDispatchProtocol.Lifetime, fireTimers: false);
                    return Task.CompletedTask;
                };
                var offered = NewStopSignal();
                var accept = NewStopSignal();
                queue.BeforeReplyReturn = async _ =>
                {
                    offered.TrySetResult();
                    await accept.Task.WaitAsync(source.Token);
                    return true;
                };
                try
                {
                    await queue.SendAsync(offer);
                    await offered.Task.WaitAsync(source.Token);
                    Assert.True(Assert.Single(queue.OfferedReplies).IsRefusal);
                    queue.AssertNoOrdinaryReply();
                    queue.AssertNoReply();
                }
                finally { accept.TrySetResult(); }

                await source.ExpectWorkerClosedAsync("upstream_session_ended");
                await queue.ReplyAsync(399, allowed: false);
                await stopped.WaitAsync(source.Token);
                await AssertStartedAsync(source, offer);
                Assert.Single(queue.OfferedReplies);
                queue.AssertReceived(source, 399);
                queue.AssertNoReply();
                queue.AssertNoOrdinaryReply();
            }, queuedReads: true, notificationClock: clock);
        }, reviewSeconds: 3600, restrictedEnrollment: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ServiceHttpFinalReplyKeepsTheOriginalIdWhenTheToolStampExpires(bool expire) =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            var drain = NewStopSignal();
            using var stream = new IdleNotificationStream(drain.Task);
            using var transport = new NotificationsHttpTransport(_ => stream, endedOn: "tools/call");
            var authority = new HeldOutputAuthority(opening.Authority);
            await WithNotificationProxyAsync(opening, authority, transport, clock, async probe =>
            {
                var ct = probe.Token;
                await InitializeHttpStopSessionAsync(probe, session, 10);
                Assert.True(await stream.WaitForReadAsync(ct));
                var stopped = Assert.IsAssignableFrom<Task>(probe.NotificationCompletion(session));
                await using var table = ObservedRoute(opening, session, probe);
                Task<MemberToolWorkerStamp?> Stamp() => probe.Proxy.ReadMemberToolStampAsync(
                    session.Id.Value, session.AgentConnectionId.Value, opening.Pin.ActivationId, opening.Pin.GrantId, ct);

                try
                {
                    probe.ListTools(session, 11);
                    AssertRunbookToolList((await probe.ReadFrame(session))["result"], qualified: false);
                    var selected = Assert.IsType<MemberToolWorkerStamp>(await Stamp());
                    var elapsed = MemberDispatchProtocol.RenewAfter / 2;
                    clock.Advance(elapsed);
                    var checks = 0;
                    authority.Hold = () => transport.Sent.Contains("tools/call") && Interlocked.Increment(ref checks) == 1;
                    await SendObservedRunbookAsync(opening, session, table, selected, 12, ct);
                    var check = await authority.Held.Task.WaitAsync(ct);
                    await stream.Cancelled.Task.WaitAsync(ct);
                    Assert.Equal(selected, await Stamp());

                    // The 404 has cancelled the GET. Expire its stamp during the first
                    // output check, while that check still has time of its own.
                    if (expire)
                    {
                        clock.Advance(MemberDispatchProtocol.Lifetime - elapsed / 2, fireTimers: false);
                        Assert.Null(await Stamp());
                    }
                    Assert.False(check.IsCancellationRequested);
                    authority.Resume.TrySetResult();
                    var last = await probe.ReadFrame(session);
                    Assert.Equal(12, last["id"]!.GetValue<int>());
                    Assert.Null(last["result"]);
                    Assert.Equal(-32000, last["error"]!["code"]!.GetValue<int>());
                    Assert.Equal(expire ? "The observed tool is unavailable." : "The MCP server ended this session.",
                        last["error"]!["message"]!.GetValue<string>());
                    await probe.ExpectClosedAsync(opening, session, "upstream_session_ended");
                    Assert.Equal(expire ? 2 : 1, checks);
                    Assert.False(stopped.IsCompleted);
                }
                finally
                {
                    authority.Resume.TrySetResult();
                    drain.TrySetResult();
                }
                await stopped.WaitAsync(ct);
                Assert.Equal(["initialize:10", "notifications/initialized", "GET", "tools/list", "tools/call"],
                    transport.Sent.ToArray());
                probe.AssertEmpty();
            }, localConnection: session.AgentConnectionId, toolStreams: new MemberToolStreams(opening.ReceiverDatabases));
        });

    [Fact]
    public Task ServiceHttpRefusalOfChangedLiveToolStillNeedsAValidStream() =>
        WithApprovedOpeningAsync(async opening =>
        {
            var session = await OpenCoveredHttpSessionAsync(opening);
            var sibling = await OpenCoveredHttpSessionAsync(opening);
            var clock = new IdleNotificationClock(opening.Clock.Now);
            using var stream = new IdleNotificationStream();
            using var changes = new IdleNotificationStream();
            using var transport = new NotificationsHttpTransport(id => id == "upstream-10" ? stream : changes);
            var retry = new HeldOutputAuthority(opening.Authority);
            var first = new HeldOutputAuthority(retry);
            await WithNotificationProxyAsync(opening, first, transport, clock, async probe =>
            {
                var ct = probe.Token;
                await InitializeHttpStopSessionAsync(probe, session, 10);
                Assert.True(await stream.WaitForReadAsync(ct));
                await InitializeHttpStopSessionAsync(probe, sibling, 20);
                Assert.True(await changes.WaitForReadAsync(ct));
                await using var table = ObservedRoute(opening, session, probe);
                async Task<MemberToolWorkerStamp> Stamp() =>
                    Assert.IsType<MemberToolWorkerStamp>(await probe.Proxy.ReadMemberToolStampAsync(
                        session.Id.Value, session.AgentConnectionId.Value, opening.Pin.ActivationId, opening.Pin.GrantId, ct));
                probe.ListTools(session, 11);
                AssertRunbookToolList((await probe.ReadFrame(session))["result"], qualified: false);
                var selected = await Stamp();
                var elapsed = MemberDispatchProtocol.RenewAfter / 2;
                clock.Advance(elapsed);
                first.Hold = () => transport.Sent.Contains("tools/call");
                try
                {
                    await SendObservedRunbookAsync(opening, session, table, selected, 12, ct);
                    await first.Held.Task.WaitAsync(ct);
                    // A sibling invalidates the selection without ending this session.
                    Assert.True(changes.SendChange());
                    var change = await probe.ReadFrame(sibling);
                    Assert.Equal("notifications/tools/list_changed", change["method"]!.GetValue<string>());
                    Assert.NotEqual(selected.ChangeVersion, (await Stamp()).ChangeVersion);
                    retry.Hold = () => true;
                    first.Resume.TrySetResult();
                    var check = await retry.Held.Task.WaitAsync(ct);
                    clock.Advance(MemberDispatchProtocol.Lifetime - elapsed / 2, fireTimers: false);
                    Assert.False(check.IsCancellationRequested);
                    retry.Resume.TrySetResult();
                    // Unlike a 404, a replacement refusal for a live POST cannot
                    // outlast the stream from which this selection came.
                    await probe.ExpectClosedAsync(opening, session);
                    Assert.Single(transport.Sent, method => method == "tools/call");
                    probe.AssertEmpty();
                }
                finally
                {
                    first.Resume.TrySetResult();
                    retry.Resume.TrySetResult();
                }
            }, localConnection: session.AgentConnectionId, toolStreams: new MemberToolStreams(opening.ReceiverDatabases));
        });
}
